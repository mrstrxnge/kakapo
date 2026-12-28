#!/usr/bin/env bash
# Builds the small room scene (from code) and a macOS standalone player with an embedded build stamp.
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
UNITY="${UNITY_EDITOR:-/Applications/Unity/Hub/Editor/6000.7.1f1/Unity.app/Contents/MacOS/Unity}"
OUT_DIR="$ROOT/out"
mkdir -p "$OUT_DIR"
SCENE_LOG="$OUT_DIR/build_scene.log"
PLAYER_LOG="$OUT_DIR/build_player.log"

"$UNITY" -batchmode -nographics -projectPath "$ROOT" \
  -executeMethod Alpha.EditorTools.AlphaCommands.BuildSmallRoomSceneBatch -logFile "$SCENE_LOG"
C1=$?
"$UNITY" -batchmode -nographics -projectPath "$ROOT" \
  -executeMethod Alpha.EditorTools.BuildTools.BuildMacOS -logFile "$PLAYER_LOG"
C2=$?
echo "SCENE_EXIT=$C1 PLAYER_EXIT=$C2"
grep -hE 'SCENE_OK|SCENE_FAILED|BUILD_RESULT|BUILD_OK|BUILD_FAILED|BUILD_EXCEPTION' "$SCENE_LOG" "$PLAYER_LOG" | tail -8
if [ "$C1" -ne 0 ] || [ "$C2" -ne 0 ]; then
  echo "--- player log tail:"
  grep -E 'error|Error|Exception|BUILD_' "$PLAYER_LOG" | tail -30
  exit 1
fi
APP="$ROOT/out/player/BlenderMindAlpha.app"
ls -d "$APP" && du -sh "$APP"
