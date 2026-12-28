#!/usr/bin/env bash
# Regenerates Assets/Alpha/Scenes/SmallRoom.unity from the SmallRoom factory (editor code).
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
UNITY="${UNITY_EDITOR:-/Applications/Unity/Hub/Editor/6000.7.1f1/Unity.app/Contents/MacOS/Unity}"
OUT_DIR="$ROOT/out"
mkdir -p "$OUT_DIR"
LOG="$OUT_DIR/build_scene.log"
"$UNITY" -batchmode -nographics -projectPath "$ROOT" \
  -executeMethod Alpha.EditorTools.AlphaCommands.BuildSmallRoomSceneBatch -logFile "$LOG"
CODE=$?
grep -hE 'SCENE_OK|SCENE_FAILED' "$LOG" | tail -3
echo "SCENE_EXIT=$CODE"
exit "$CODE"
