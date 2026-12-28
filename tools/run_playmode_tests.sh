#!/usr/bin/env bash
# Runs the PlayMode test suite in the editor (not headless-graphics: needs a real graphics device).
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
UNITY="${UNITY_EDITOR:-/Applications/Unity/Hub/Editor/6000.7.1f1/Unity.app/Contents/MacOS/Unity}"
OUT_DIR="$ROOT/out"
mkdir -p "$OUT_DIR"
RESULTS="$OUT_DIR/playmode-results.xml"
LOG="$OUT_DIR/playmode.log"
rm -f "$RESULTS"
"$UNITY" -batchmode -projectPath "$ROOT" -runTests -testPlatform PlayMode \
  -testResults "$RESULTS" -logFile "$LOG"
CODE=$?
if [ ! -f "$RESULTS" ]; then
  echo "NO RESULTS (unity exit $CODE); log tail:"
  tail -40 "$LOG"
  exit 1
fi
python3 "$ROOT/tools/check_test_results.py" "$RESULTS"
STATUS=$?
echo "UNITY_EXIT=$CODE"
exit "$STATUS"
