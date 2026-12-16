#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
GAME_DIR="${GAME_DIR:-D:/Steam/steamapps/common/A Dance of Fire and Ice}"
MANAGED="$GAME_DIR/A Dance of Fire and Ice_Data/Managed"
UMM="$MANAGED/UnityModManager"
CSC="${CSC:-D:/ChreyTools Agent/tools/roslyn/tasks/net472/csc.exe}"
OUT="$ROOT/out"
MODDIR="$GAME_DIR/Mods/ADOFAI.HumanMacro"

mkdir -p "$OUT"
mapfile -t SRC < <(find "$ROOT/src" -name '*.cs' -print | sort)

REFS=(
  "$MANAGED/mscorlib.dll"
  "$MANAGED/System.dll"
  "$MANAGED/System.Core.dll"
  "$MANAGED/System.Xml.dll"
  "$MANAGED/netstandard.dll"
  "$MANAGED/UnityEngine.dll"
  "$MANAGED/UnityEngine.CoreModule.dll"
  "$MANAGED/UnityEngine.IMGUIModule.dll"
  "$MANAGED/UnityEngine.InputLegacyModule.dll"
  "$MANAGED/UnityEngine.AudioModule.dll"
  "$MANAGED/UnityEngine.TextRenderingModule.dll"
  "$MANAGED/UnityEngine.UIModule.dll"
  "$MANAGED/UnityEngine.UI.dll"
  "$MANAGED/Assembly-CSharp.dll"
  "$MANAGED/Assembly-CSharp-firstpass.dll"
  "$MANAGED/RDTools.dll"
  "$MANAGED/Newtonsoft.Json.dll"
  "$UMM/UnityModManager.dll"
  "$UMM/0Harmony.dll"
)

ARGS=(
  -nologo
  -target:library
  -platform:anycpu
  -langversion:latest
  -unsafe+
  -codepage:65001
  -nostdlib+
  "-out:$OUT/ADOFAI.HumanMacro.dll"
)
for ref in "${REFS[@]}"; do
  ARGS+=("-r:$ref")
done

"$CSC" "${ARGS[@]}" "${SRC[@]}"

if [[ "${1:-}" != "--no-install" ]]; then
  mkdir -p "$MODDIR"
  cp "$OUT/ADOFAI.HumanMacro.dll" "$MODDIR/"
  cp "$ROOT/Info.json" "$MODDIR/"
  cp "$ROOT/README.md" "$MODDIR/" 2>/dev/null || true
  echo "deployed: $MODDIR"
fi
echo "built: $OUT/ADOFAI.HumanMacro.dll"
