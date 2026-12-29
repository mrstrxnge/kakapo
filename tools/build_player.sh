#!/usr/bin/env bash
# Builds the macOS standalone player from the committed scene with an embedded build stamp.
# The scene itself is generated separately by tools/build_scene.sh (only when it is missing
# here, BuildTools creates it from code).
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
UNITY="${UNITY_EDITOR:-/Applications/Unity/Hub/Editor/6000.7.1f1/Unity.app/Contents/MacOS/Unity}"
OUT_DIR="$ROOT/out"
mkdir -p "$OUT_DIR"
PLAYER_LOG="$OUT_DIR/build_player.log"

"$UNITY" -batchmode -nographics -projectPath "$ROOT" \
  -executeMethod Alpha.EditorTools.BuildTools.BuildMacOS -logFile "$PLAYER_LOG"
C2=$?
echo "PLAYER_EXIT=$C2"
grep -hE 'BUILD_RESULT|BUILD_OK|BUILD_FAILED|BUILD_EXCEPTION' "$PLAYER_LOG" | tail -5
if [ "$C2" -ne 0 ]; then
  echo "--- player log tail:"
  grep -E 'error|Error|Exception|BUILD_' "$PLAYER_LOG" | tail -30
  exit 1
fi
if [ "${KAKAPO_DEVELOPMENT_AUDIT:-0}" = 1 ]; then
  APP="$ROOT/out/audit-player/Kakapo.app"
else
  APP="$ROOT/out/player/Kakapo.app"
fi
ls -d "$APP" && du -sh "$APP"
