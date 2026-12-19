#!/bin/sh
# Runs CrowdSec with Gate's files, and enrols it in the CrowdSec console when there's a key.
DONE=/etc/crowdsec/.gate-enrolled

# They can't be put there directly: it's a volume, and Podman only copies configs into what's underneath.
cp -r /gate/files/. /etc/crowdsec/ || exit 1

# The image can enrol too (ENROLL_KEY), but then CrowdSec doesn't start when the key is wrong or the console can't be
# reached, and the sites behind its firewall are down.

enroll() {
  until cscli lapi status > /dev/null 2>&1; do sleep 2; done
  until cscli console enroll --name "$CONSOLE_NAME" "$CONSOLE_KEY"; do
    tries=$((${tries:-0} + 1))
    if [ "$tries" -ge 5 ]; then
      echo "gate-enroll: not enrolled in the CrowdSec console. Check CROWDSEC_ENROLL_KEY in .env. CrowdSec works without it."
      return
    fi
    sleep 60
  done
  printf %s "$CONSOLE_KEY" | sha256sum > "$DONE"
  echo "gate-enroll: enrolled. Accept this server in the CrowdSec console."
  kill -HUP 1
}

if [ -n "$CONSOLE_KEY" ] && [ "$(printf %s "$CONSOLE_KEY" | sha256sum)" != "$(cat "$DONE" 2> /dev/null)" ]; then
  enroll &
fi
exec sh /run.sh
