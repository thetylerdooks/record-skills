#!/bin/bash
# Runs the app's unattended test recording with an outside time limit.
#
#   smoke-watchdog.sh APP_PATH SECONDS OUTDIR
#
# Starts "APP_PATH/Contents/MacOS/Record Skills" --smoke SECONDS --out OUTDIR in the background (output in
# OUTDIR/smoke.log; the recording's "Skill Recorded (D, Month)" folder is made in OUTDIR). A separate watchdog kills
# that process and its children (by PID only) if it is still alive after 2*SECONDS+30 s. Prints the result and the
# produced folder's files; exits with the app's exit code (0 = saved, 3 = Screen Recording is off, 4 = the app's own
# time limit, 137 = killed by the watchdog).
set -u
USAGE="usage: smoke-watchdog.sh APP_PATH SECONDS OUTDIR"
APP="${1:?$USAGE}"
SECS="${2:?$USAGE}"
OUT="${3:?$USAGE}"
case "$SECS" in ''|*[!0-9]*) echo "$USAGE" >&2; exit 2 ;; esac
BIN="$APP/Contents/MacOS/Record Skills"
[ -x "$BIN" ] || { echo "not found: $BIN" >&2; exit 2; }
mkdir -p "$OUT" || exit 2
LOG="$OUT/smoke.log"
LIMIT=$((2 * SECS + 30))

"$BIN" --smoke "$SECS" --out "$OUT" >"$LOG" 2>&1 &
PID=$!

(
  waited=0
  while [ "$waited" -lt "$LIMIT" ]; do
    sleep 1
    kill -0 "$PID" 2>/dev/null || exit 0
    waited=$((waited + 1))
  done
  echo "watchdog: still running after $LIMIT s; killing $PID and its children" >>"$LOG"
  pkill -KILL -P "$PID"
  kill -KILL "$PID" 2>/dev/null
) &
DOG=$!

wait "$PID"
CODE=$?
kill "$DOG" 2>/dev/null
wait "$DOG" 2>/dev/null

echo "--- $LOG"
cat "$LOG"
echo "--- result: exit $CODE"
FOLDER="$(grep '^/' "$LOG" | tail -n 1)"
if [ -n "$FOLDER" ] && [ -d "$FOLDER" ]; then
  echo "--- $FOLDER"
  ls -l "$FOLDER"
else
  echo "--- no folder was produced"
fi
exit "$CODE"
