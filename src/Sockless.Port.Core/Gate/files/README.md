# Files of Sockless Gate

Copied unchanged from `deploy/` of [sockless-gate](https://github.com/sockless-coding/sockless-gate) at commit `08611ba`
(after release 2026.12.1). Update them by copying again, never by editing; then compare `compose.yaml` here with theirs by hand.

Ours are only:

- `compose.yaml`: their compose file without bind mounts. Every file it needs is a Compose config with its content in the
  file, which Compose copies into the container, so it also works on engines on other hosts. Lines with `#{name}` are
  replaced by `GateSetup`.
- `start-crowdsec.sh`: copies those files into CrowdSec's volume, and enrols it in its console without stopping it when
  that fails.
