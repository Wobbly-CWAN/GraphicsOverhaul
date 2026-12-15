#!/usr/bin/env bash
# Rebuilds Shaders/Built/graphicsoverhaul-shaders from Shaders/ with the Unity editor (2022.3.62f2, the version game 1.1
# and 1.2 run; the free Personal licence is enough), and records the sources it was built from in
# Shaders/Built/sources.sha256. CI can't run Unity, so the built bundle is committed and the build embeds it.
# Usage: [UNITY=<path to the Unity editor binary>] tools/build-shaders.sh
#        tools/build-shaders.sh --check   (exit 1 if Shaders/ changed since the bundle was built)
set -eu
repo=$(cd "$(dirname "$0")/.." && pwd)
built="$repo/Shaders/Built"
sums() { (cd "$repo/Shaders" && find . -maxdepth 1 -type f \( -name '*.shader' -o -name '*.compute' -o -name '*.cginc' -o -name '*.h' -o -name '*.hlsli' \) | sort | xargs sha256sum); }
if [ "${1:-}" = "--check" ]; then
  if diff <(sums) "$built/sources.sha256" >/dev/null; then echo "the built shaders match Shaders/"; exit 0; fi
  echo "Shaders/ changed since the bundle was built: run tools/build-shaders.sh" >&2; diff <(sums) "$built/sources.sha256" >&2 || true; exit 1
fi
unity="${UNITY:-$HOME/Unity/Hub/Editor/2022.3.62f2/Editor/Unity}"
[ -x "$unity" ] || { echo "no Unity editor at $unity (set UNITY)" >&2; exit 2; }
proj="$repo/ShaderBuild"
mkdir -p "$proj/Assets/GraphicsOverhaul"
rsync -a --delete --exclude '*.meta' --exclude 'Built/' "$repo/Shaders/" "$proj/Assets/GraphicsOverhaul/"
"$unity" -batchmode -nographics -quit -projectPath "$proj" -buildTarget Win64 -executeMethod BuildBundle.Build -logFile "$proj/Logs/build.log"
grep -E "GO: |Shader error|error CS" "$proj/Logs/build.log" | grep -v LogAssemblyErrors || true
grep -q "GO: built" "$proj/Logs/build.log" || { echo "the build failed: $proj/Logs/build.log" >&2; exit 1; }
mkdir -p "$built"
cp "$proj/Bundles/graphicsoverhaul-shaders" "$built/graphicsoverhaul-shaders"
sums > "$built/sources.sha256"
ls -la "$built"
