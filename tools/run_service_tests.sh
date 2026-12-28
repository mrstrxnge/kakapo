#!/usr/bin/env bash
# Runs the Python life service tests; fails on error or when fewer than the required number of
# tests ran (EXPECT_MIN_SERVICE, default 48).
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
MIN="${EXPECT_MIN_SERVICE:-48}"
cd "$ROOT/service" || exit 1
OUT="$(python3 -m unittest discover -s tests 2>&1)"
CODE=$?
echo "$OUT" | tail -8
if [ "$CODE" -ne 0 ]; then
  echo "SERVICE TESTS FAILED (exit $CODE)"
  exit 1
fi
RAN="$(echo "$OUT" | sed -n 's/^Ran \([0-9][0-9]*\) tests\?.*/\1/p' | tail -1)"
echo "SERVICE_TESTS ran=${RAN:-0} min_required=$MIN"
if [ -z "$RAN" ] || [ "$RAN" -lt "$MIN" ]; then
  echo "MANDATORY CHECK FAILED: service tests ran=${RAN:-0} < required $MIN"
  exit 1
fi
echo "SERVICE CHECKS OK"
