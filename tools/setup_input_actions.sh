#!/usr/bin/env bash
# Creates and assigns the Input System default project-wide actions asset
# (same effect as Project Settings > Input System Package > Input Actions >
# "Create and assign a default project-wide Action Asset").
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
UNITY="${UNITY_EDITOR:-/Applications/Unity/Hub/Editor/6000.7.1f1/Unity.app/Contents/MacOS/Unity}"
OUT_DIR="$ROOT/out"
mkdir -p "$OUT_DIR"
LOG="$OUT_DIR/input_actions.log"
"$UNITY" -batchmode -nographics -projectPath "$ROOT" \
  -executeMethod Alpha.EditorTools.AlphaCommands.EnsureProjectWideInputActionsBatch -logFile "$LOG"
CODE=$?
grep -hE 'INPUT_ACTIONS_OK|INPUT_ACTIONS_FAILED' "$LOG" | tail -3
echo "INPUT_ACTIONS_EXIT=$CODE"
exit "$CODE"
