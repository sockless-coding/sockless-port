#!/bin/sh
# Rotates Traefik's access log once a day, or earlier when it reaches MAX_BYTES. Keeps one old file.
LOG="${LOG:-/var/log/traefik/access.log}"
MARK="$(dirname "$LOG")/.rotated"
MAX_BYTES="${MAX_BYTES:-104857600}"
INTERVAL="${INTERVAL:-60}"
trap 'exit 0' TERM INT

[ -e "$MARK" ] || touch "$MARK"
while :; do
  if [ -s "$LOG" ] && { [ "$(stat -c %s "$LOG")" -ge "$MAX_BYTES" ] || [ -n "$(find "$MARK" -mmin +1439)" ]; }; then
    mv -f "$LOG" "$LOG.1"
    # Process 1 is run.sh, which passes it on. USR1 makes Traefik open a new file. If that fails, it still writes to the renamed one.
    if kill -USR1 1; then
      touch "$MARK"
      echo "rotated $LOG"
    else
      mv -f "$LOG.1" "$LOG"
    fi
  fi
  sleep "$INTERVAL" &
  wait $!
done
