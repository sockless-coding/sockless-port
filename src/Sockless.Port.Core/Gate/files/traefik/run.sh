#!/bin/sh
# Runs Traefik, and restarts it when Sockless Gate has new settings that Traefik only reads at startup, such as
# certificate issuers. Without Sockless Gate it just runs Traefik with traefik.yml.
#
#   /gate/settings   written by Sockless Gate, read-only here. "wanted" holds a version and a restart number.
#   /gate/status     written here, read-only for Sockless Gate.
#
# A version is a folder with resolvers.yml, ca-*.pem and env-*. Nothing in it is ever run or used as a command. If
# Traefik doesn't work with a version, the one before is put back.
umask 077
SETTINGS=/gate/settings
STATUS=/gate/status
LIVE=/run/gate-settings          # PublishIssuers.cs refers to this folder
BASE=/etc/traefik/traefik.yml
LOG=/run/gate-log
PATIENCE="${PATIENCE:-60}"       # seconds for a new version to start, including plugins it may have to download

child=
version=none                     # what runs now
good=none                        # the last one that worked
failed=
request=0                        # the last restart that was carried out
message=
since=0

nap() { sleep "$1" & wait $!; }  # unlike a plain sleep, lets signals through at once

report() { # state
  [ -d "$STATUS" ] || return 0
  printf 'state=%s\nversion=%s\ngood=%s\nfailed=%s\nrequest=%s\nsince=%s\nmessage=%s\n' \
    "$1" "$version" "$good" "$failed" "$request" "$since" "$message" > "$STATUS/status.tmp" \
    && chmod 644 "$STATUS/status.tmp" && mv -f "$STATUS/status.tmp" "$STATUS/status"
}

known() { sed -n "s/^$1=//p" "$STATUS/status" 2>/dev/null | head -1; }

is_version() { # a name we would have made, for a folder that is there
  case "$1" in
    none) return 0 ;;
    '' | *[!0-9a-f]*) return 1 ;;
  esac
  [ -f "$SETTINGS/$1/resolvers.yml" ]
}

read_wanted() {
  new_version= new_request=
  [ -r "$SETTINGS/wanted" ] && read -r new_version new_request < "$SETTINGS/wanted"
  case "$new_request" in '' | *[!0-9a-f]*) return 1 ;; esac
  is_version "$new_version"
}

start() { # version
  version="$1"
  since="$(date +%s)"
  rm -rf "$LIVE"
  mkdir -p "$LIVE"
  if [ "$version" = none ]; then
    cp "$BASE" "$LIVE/traefik.yml"
  else
    cp "$SETTINGS/$version"/* "$LIVE/"
    # The section in traefik.yml makes way for the one from Sockless Gate.
    { awk '/^certificatesResolvers:/ { skip = 1; next } skip && /^[^ \t\r#]/ { skip = 0 } !skip' "$BASE"; echo; cat "$LIVE/resolvers.yml"; } > "$LIVE/traefik.yml"
  fi
  echo 'gate-run: starting Traefik' >&3
  (
    # Traefik reads a token from the file named in <NAME>_FILE, so tokens don't end up in its environment.
    for file in "$LIVE"/env-*; do
      name="${file##*/env-}"
      case "$name" in '' | *[!A-Z0-9_]*) continue ;; esac
      unset "$name"
      export "${name}_FILE=$file"
    done
    umask 022                    # Sockless Gate reads the access log that Traefik makes
    exec traefik --configFile="$LIVE/traefik.yml"
  ) >&3 2>&1 &
  child=$!
}

stop() {
  kill -TERM "$child" 2>/dev/null
  while kill -0 "$child" 2>/dev/null; do wait "$child" 2>/dev/null; done
}

works() { # whether Traefik answers within the time it gets
  tries=0
  while [ "$tries" -lt "$PATIENCE" ]; do
    nap 1
    kill -0 "$child" 2>/dev/null || return 1
    wget -q -T 2 -O /dev/null --header 'Host: traefik' http://127.0.0.1:8081/api/version 2>/dev/null && return 0
    tries=$((tries + 1))
  done
  return 1
}

try() { # version, fallback
  start "$1"
  report busy
  if [ "$1" = "$2" ] || works; then
    good="$1" failed= message=
  else
    stop
    failed="$1" message="Traefik didn't answer in time or stopped. Its log says why."
    echo "gate-run: version $1 doesn't work, going back to $2" >&3
    start "$2"
  fi
  report running
}

# Everything Traefik says goes to the container's log. Errors about certificates are also kept for Sockless Gate.
rm -f "$LOG"
mkfifo "$LOG"
exec 3<> "$LOG"
(
  umask 022
  exec awk -v out="$STATUS/errors.log" '
    function save(  i) {
      printf "" > (out ".tmp")
      for (i = (n > 40 ? n - 40 : 0); i < n; i++) print lines[i] > (out ".tmp")
      close(out ".tmp")
      system("mv -f " out ".tmp " out " 2>/dev/null")
    }
    { print; fflush() }
    /^gate-run: starting/ { n = 0; save() }
    /ERR/ && /\.acme/ { lines[n++] = substr($0, 1, 3000); delete lines[n - 41]; save() }
  ' < "$LOG"
) &

trap 'stop; exit 0' TERM INT
trap 'kill -HUP "$child" 2>/dev/null' HUP       # reload traefik/dynamic
trap 'kill -USR1 "$child" 2>/dev/null' USR1     # open a new access log, see rotate.sh
(umask 022; exec sh /rotate.sh) &

# ---- Start with what worked before, or with something new that hasn't been refused yet ----
good="$(known good)"
is_version "$good" || good=none
failed="$(known failed)"
if read_wanted; then
  request="$new_request"
  if [ "$new_version" = "$failed" ]; then
    message="$(known message)"
    start "$good"
    report running
  else
    try "$new_version" "$good"
  fi
else
  try "$good" "$good"
fi

# ---- Follow Sockless Gate ----
while :; do
  nap 2
  if ! kill -0 "$child" 2>/dev/null; then
    wait "$child"
    code=$?
    echo "gate-run: Traefik stopped with code $code" >&3
    nap 1
    exit "$code"                 # Docker starts the container again
  fi
  read_wanted || continue
  if [ "$new_request" != "$request" ] || { [ "$new_version" != "$version" ] && [ "$new_version" != "$failed" ]; }; then
    request="$new_request"
    stop
    try "$new_version" "$good"
  fi
done
