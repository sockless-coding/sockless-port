#!/bin/sh
# Runs CrowdSec, and gives it the firewall rules made in Sockless Gate. Without Sockless Gate it just runs CrowdSec.
#
#   /gate/settings   written by Sockless Gate, read-only here. "wanted" holds a version and a reload number.
#   /gate/status     written here, read-only for Sockless Gate.
#
# A version is a folder with one file per rule. CrowdSec checks them before they are used; if it refuses them, the rules
# from before stay. See traefik/run.sh, which does the same for Traefik.
SETTINGS=/gate/settings
STATUS=/gate/status
RULES=/etc/crowdsec/appsec-rules
PATIENCE="${PATIENCE:-60}"       # seconds for the firewall to answer again after a reload

version=none                     # the rules in use
failed=
request=0
message=
since="$(date +%s)"

report() { # state
  [ -d "$STATUS" ] || return 0
  printf 'state=%s\nversion=%s\nfailed=%s\nrequest=%s\nsince=%s\nmessage=%s\n' \
    "$1" "$version" "$failed" "$request" "$since" "$message" > "$STATUS/status.tmp" \
    && chmod 644 "$STATUS/status.tmp" && mv -f "$STATUS/status.tmp" "$STATUS/status"
}

known() { sed -n "s/^$1=//p" "$STATUS/status" 2>/dev/null | head -1; }

is_version() {
  case "$1" in
    none) return 0 ;;
    '' | *[!0-9a-f]*) return 1 ;;
  esac
  [ -d "$SETTINGS/$1" ]
}

read_wanted() {
  new_version= new_request=
  [ -r "$SETTINGS/wanted" ] && read -r new_version new_request < "$SETTINGS/wanted"
  case "$new_request" in '' | *[!0-9a-f]*) return 1 ;; esac
  is_version "$new_version"
}

install_rules() { # version
  rm -f "$RULES"/gate-custom-*.yaml
  [ "$1" = none ] && return 0
  for file in "$SETTINGS/$1"/*.yaml; do
    [ -f "$file" ] && cp "$file" "$RULES/gate-${file##*/}"
  done
  return 0
}

# Without a key the firewall refuses, which is an answer too. This image has no curl.
answers() { wget -S -q -T 2 -O /dev/null http://127.0.0.1:7422/ 2>&1 | grep -q 'HTTP/'; }

wait_for_answer() {
  tries=0
  until answers; do
    tries=$((tries + 1))
    [ "$tries" -ge "$1" ] && return 1
    sleep 1
  done
}

apply() { # version
  echo "gate-run: checking rules $1"
  install_rules "$1"
  if ! crowdsec -c /etc/crowdsec/config.yaml -t > /tmp/gate-check 2>&1; then
    message="$(sed -n 's/.*level=fatal msg="\(.*\)"$/\1/p' /tmp/gate-check | tail -1 | tr -d '\r' | cut -c1-500)"
    echo "gate-run: CrowdSec refused rules $1, keeping $version"
    failed="$1"
    install_rules "$version"
    report running
    return
  fi

  # Until it works, it counts as failed. If CrowdSec stops now, the container then starts with the rules from before.
  before="$version" failed="$1" message='CrowdSec stopped while it loaded these rules.'
  report busy
  kill -HUP 1
  sleep 1
  wait_for_answer "$PATIENCE" || { install_rules "$before"; message="CrowdSec didn't answer after loading these rules."; kill -HUP 1; report running; return; }
  version="$1" failed= message= since="$(date +%s)"
  echo "gate-run: using rules $1"
  report running
}

follow() {
  wait_for_answer 600
  report running
  while :; do
    if read_wanted && { [ "$new_request" != "$request" ] || { [ "$new_version" != "$version" ] && [ "$new_version" != "$failed" ]; }; }; then
      request="$new_request"
      apply "$new_version"
    fi
    sleep 2
  done
}

# Start with the rules that worked last. New ones are only checked once CrowdSec runs.
version="$(known version)"
is_version "$version" || version=none
failed="$(known failed)" message="$(known message)"
read_wanted && request="$new_request"
install_rules "$version"
follow &
exec /bin/bash /docker_start.sh
