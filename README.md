# Sockless Port

Self-hosted container management for Docker, Docker Swarm and Podman. Sockless Port runs as a container and manages containers, stacks, images, volumes and networks on the local engine, and on remote engines through a lightweight agent. On a swarm manager it also manages services, nodes, secrets, configs and swarm stacks, and on Podman its pods.

> **Status:** early development. Phases 0 to 9 are done: Compose and swarm stacks, containers, images, volumes and networks, remote engines through agents, Docker Swarm, Podman pods, and users with roles per endpoint, an audit log, single sign-on, backups and built-in HTTPS. The roadmap is in [docs/plan.md](docs/plan.md).

## Install

Sockless Port is published as two images for `linux/amd64` and `linux/arm64`:

| Image | What |
|---|---|
| `ghcr.io/sockless-coding/sockless-port` | The server: the web UI, which manages the engine it runs on |
| `ghcr.io/sockless-coding/sockless-port-agent` | The agent, for each other host you want to manage. You don't need it for the server's own host |

Each release is tagged with its version (for example `2026.11.0`), with its month (`2026.11`, the newest revision that month) and with `latest`. Pin a version if you want updates to happen only when you choose. The [releases](https://github.com/sockless-coding/sockless-port/releases) list what changed.

### The server

With Docker Compose, save this as `compose.yaml`:

```yaml
name: sockless-port

services:
  sockless-port:
    image: ghcr.io/sockless-coding/sockless-port:latest
    container_name: sockless-port
    restart: unless-stopped
    ports:
      - "9000:8080"
    volumes:
      - port-data:/data
      - /var/run/docker.sock:/var/run/docker.sock
    group_add:
      - "${DOCKER_GID:-999}"   # the group that owns the socket, see below

volumes:
  port-data:
```

Then start it and get the setup token from the log:

```sh
DOCKER_GID=$(stat -c %g /var/run/docker.sock) docker compose up -d
docker logs sockless-port
```

Or without Compose:

```sh
docker run -d --name sockless-port --restart unless-stopped \
  -p 9000:8080 \
  -v sockless-port-data:/data \
  -v /var/run/docker.sock:/var/run/docker.sock \
  --group-add "$(stat -c %g /var/run/docker.sock)" \
  ghcr.io/sockless-coding/sockless-port:latest
docker logs sockless-port
```

On rootful Podman, mount its socket in place of Docker's:

```sh
sudo systemctl enable --now podman.socket
sudo podman run -d --name sockless-port --restart always \
  -p 9000:8080 \
  -v sockless-port-data:/data \
  -v /run/podman/podman.sock:/var/run/docker.sock \
  --group-add "$(sudo stat -c %g /run/podman/podman.sock)" \
  --security-opt label=disable \
  ghcr.io/sockless-coding/sockless-port:latest
sudo podman logs sockless-port
```

Open <http://localhost:9000> (or the host's address on port 9000), enter the setup token and create the first administrator. The token is printed to the log on every start until an account exists, and stops working once setup is complete.

Data (the SQLite database, encryption keys, internal CA and stack files) is kept in the data volume, mounted at `/data`. Keep the volume: it's what makes updates and agents keep working.

The app runs as a non-root user, so it needs the group that owns the engine socket. On Linux, `stat -c %g /var/run/docker.sock` prints it. On Docker Desktop the socket inside containers belongs to group `0`, so use `DOCKER_GID=0` (or `--group-add 0`). Without the group the dashboard shows the endpoint as offline with "Permission denied" and says what to change.

[docker/compose.yaml](docker/compose.yaml) is the same file with comments on the optional settings: a reverse proxy, [HTTPS](#https) and [single sign-on](#single-sign-on).

### Agents for other hosts

You don't install the agent by hand. In Sockless Port, go to **Endpoints → Add agent** and give the host's name or address as Sockless Port reaches it. The endpoint's page then shows the install command for Docker, rootful or rootless Podman, or Docker Swarm (one agent per node), with a one-time enrolment token valid for an hour. Run it on that host; the endpoint comes online once the agent has enrolled.

The agent listens on port 9001, which must be reachable from the Sockless Port server; the agent never connects back. The command uses the agent image of the same version as the server.

### Updating

Take a backup first (Settings → Backup). Then pull the new image and recreate the container; the data volume carries everything over:

```sh
docker compose pull && docker compose up -d
# or, without Compose:
docker pull ghcr.io/sockless-coding/sockless-port:latest
docker rm -f sockless-port   # then the same docker run command as above
```

Agents older than the server are marked **Update available** under Endpoints, and their endpoint's page shows the command that replaces the agent's container. An agent keeps its identity in its volume, so it doesn't need enrolling again.

## Using it

### Which engine it manages

On first start Sockless Port looks for an engine in this order: `DOCKER_HOST`, `/var/run/docker.sock`, `/run/podman/podman.sock`, `$XDG_RUNTIME_DIR/podman/podman.sock`. It uses the first that answers. To choose one explicitly, set `Port__LocalEngine` (for example `unix:///run/podman/podman.sock` or `tcp://10.0.0.5:2375`). That setting also replaces the stored address on every start.

### Stacks

Stacks are Compose projects. Each one's `compose.yaml` and `.env` are kept in `/data/stacks/<endpoint>/<name>/`, and the image's bundled `docker compose` runs from there against the engine. Projects started with `docker compose` elsewhere on the engine are listed too: they can be started, stopped and taken down by name, or adopted to be edited and redeployed from Sockless Port.

Compose runs inside the Sockless Port container, not on the engine's host, so:

- **Relative bind mounts** (`./data:/data`) resolve inside the data volume, which the engine can't see. Use absolute host paths or named volumes. The editor warns when a file has them.
- **`build:`** has no build context: only the two files are stored, and the image has no Buildx. Build and push images elsewhere, then use `image:`.
- **Interpolation** (`${VAR}`) uses the stack's `.env` only. Sockless Port's own environment is never passed to Compose.
- **Registry credentials** stored under Registries are used for the pulls Compose makes.

To use another Compose binary, set `Port__Compose` (for example `docker compose`, or a full path).

#### Stacks from a git repository

A stack's compose file can come from a branch of a git repository: choose **From a git repository** when creating one, or connect an existing stack under its **Repository** tab. Give the address (`https://…`, `ssh://…` or `git@host:owner/repo.git`), the branch, and the compose file's path in it. The `.env` is kept in Sockless Port and edited there (best for secrets) unless you name one in the repository too. Private repositories need an access token over https, or an SSH key; Sockless Port can generate a key and show the public half to add as a read-only deploy key. Tokens and keys are stored encrypted.

The server fetches the branch with the image's bundled `git` into `/data/git/<endpoint>/<name>/`, and Compose runs in that checkout, so `env_file:` and other files next to the compose file are found. Files from the repository are read-only in the editor; change them in the repository, then **Fetch**. A fetch never deploys: **Review and deploy** shows the commits since the last deploy and the changes to the files. Each deploy records its commit, shown on the stack's page.

To redeploy by itself when the branch moves, the stack can check it every 5 minutes to daily, or turn on a **webhook** (the Repository tab shows its address and secret) and add it to the repository as a push webhook with content type `application/json`. GitHub, Gitea, Forgejo and GitLab are recognised; other callers can send the secret in an `X-Gitlab-Token` header. Automatic redeploys only happen while the stack is deployed, and only when its files changed. Images aren't built from the repository: `build:` isn't available, as for other stacks.

To use another git binary, set `Port__Git`.

#### API for one stack

Another program can see a stack's status and update or restart it. On a managed stack's **API** tab, create a token and choose whether it may do more than read. It's shown once, and works for that stack only.

```sh
curl -H "Authorization: Bearer spt_…" https://port.example.com/api/stack                  # services, images, last job
curl -H "Authorization: Bearer spt_…" -X POST https://port.example.com/api/stack/update   # pull images, recreate what changed
curl -H "Authorization: Bearer spt_…" -X POST https://port.example.com/api/stack/restart
```

[Sockless Gate](https://github.com/sockless-coding/sockless-gate) uses this to update the containers it runs in.

#### Inventory for other programs

Another program can read which containers run on every endpoint. Create a token under **Settings > Programs** (administrators); it's shown once and can't change anything.

```sh
curl -H "Authorization: Bearer spi_…" https://port.example.com/api/inventory
```

The answer has each container's name, image, state, stack, published ports, networks and addresses (IP and MAC), but no environment variables, labels, commands or mounts. An endpoint that can't be read is listed with the reason. `/api/inventory/images` has the vulnerabilities that scans found in the images, when there is a fix and the risk wasn't accepted. [Sockless Nexus](https://github.com/sockless-coding/sockless-nexus) uses this to show what runs behind each exposed site. It only connects over [HTTPS](#https).

### Templates

**Templates** in the sidebar (operators) lists ready-made apps. Choosing one asks for its settings, ports and storage, shows the files it makes and points out settings that reach into the host (privileged mode, the engine's socket, the host's network). Saving creates an ordinary stack that isn't deployed yet: it opens in the stack's review, where you check the files and deploy.

About 20 common apps come with Sockless Port and need no internet access. Administrators can add feeds under **Template sources**: Portainer's app template format (version 2 or 3, e.g. Portainer's own list or Lissy93/portainer-templates) and the linuxserver.io API, offered there with one click. Feeds are downloaded when added and again daily, and kept in `/data/templates`. Stack templates' compose files are fetched from GitHub or GitLab when the template is opened. Nothing is downloaded until an administrator adds a feed.

### Sockless Gate

**Templates**, **Set up Sockless Gate** installs [Sockless Gate](https://github.com/sockless-coding/sockless-gate): Traefik and CrowdSec, controlled from a page on your LAN. The form asks for:

- **The address of its page**, and which LAN addresses may open it.
- **The edge network:** a new one, or an existing one with a fixed IP address for Traefik. On a macvlan or ipvlan network Traefik gets its own address on your LAN, and the host's ports aren't published.
- **The host's LAN address**, when its ports are published. Gate's page has its own port, 8444, and is only open on that address. It has to be fixed: Traefik doesn't start when the host doesn't have it.
- **The networks of your apps**, which Traefik joins as well.
- **A CrowdSec enrolment key**, optional. If enrolling fails, CrowdSec runs without it and its log says why.

Passwords and keys are made when you save. Check the files, deploy, then open Gate's page at `https://<its address>:8444` and enter `GATE_SETUP_CODE` from the stack's `.env`. Everything is in the stack's two files, so it also works on remote endpoints. Gate's own `backup.sh` doesn't apply to it: use the stack's *Snapshots and backups* tab.

Never forward port 8444 in your router. The port for sites, 443, doesn't lead to Gate's page.

**Stacks made before the page had its own port** keep working on 443. To change one, back it up, and then in the stack's editor:

1. In `compose.yaml`, under `configs`, `traefik.yml`, `entryPoints`, add `admin:` with `address: ":8444"` below it.
2. Under `traefik-gate.yml`, change the router `gate` to `entryPoints: [admin]`.
3. If Traefik has `ports`, add `"${GATE_ADDRESS:?}:${GATE_PORT:-8444}:8444"` there, and `GATE_ADDRESS=` with the host's LAN address to `.env`.
4. Take the stack down, keeping its volumes, and deploy it again. Compose doesn't replace containers when only a config's content changes.

With an OpenID Connect provider, also add the port to the redirect address there.

Containers on every network Traefik joins can read its status API on port 8081, which lists your sites and their backends. On a macvlan or ipvlan edge network, so can your LAN.

### Sockless Nexus

**Templates**, **Set up Sockless Nexus** installs [Sockless Nexus](https://github.com/sockless-coding/sockless-nexus), an inventory of every device in a home lab, with its PostgreSQL database. Browsers can only sign in to it over HTTPS, so it needs a reverse proxy such as Sockless Gate, except on the host itself. The form asks for:

- **Its address**, such as `nexus.example.com`. Empty if you only open it on the host, at `http://localhost:8090`.
- **The reverse proxy's network**, when the proxy runs in a container on the same engine. Nexus joins it, and the proxy sends visitors to `http://<stack>-nexus-1:8080`.
- **A port on the host**, for a proxy that runs elsewhere, and the only host address it's published on. It's plain HTTP: never forward it in your router. Leave the port empty when the proxy uses the network.

The database password and the setup code are made when you save. Check the files, deploy, then open Nexus and enter `NEXUS_SETUP_CODE` from the stack's `.env`. The `.env` also has the settings for vulnerability lists and two-factor sign-in.

Nexus's own `backup.sh` doesn't apply to it: use the stack's *Snapshots and backups* tab, and always keep the volumes `db` and `keys` together. Without the keys, the passwords stored in the database can't be read.

**Keep it on your LAN.** It holds the keys to your network.

### Notifications

Administrators set up notifications under **Notifications**: channels (a webhook, an ntfy topic, a Gotify server or email over SMTP) and rules that say what goes to which channel, for one endpoint or all. Rules can send containers that exit with an error, keep restarting or turn unhealthy; endpoints that are offline for two minutes; agents older than the server; new critical or high vulnerabilities; image updates found by the scheduled check; CPU or memory above a threshold for some minutes (needs resource history on); and failed stack jobs. Each alert is sent once until it clears, and a rule's quiet period holds back repeats. Set the server's address there too, so notifications link to the page about each alert.

### Docker Swarm

When the endpoint is a swarm manager, the sidebar gets a Swarm section: the cluster (nodes, managers, resources and join tokens, shown only on request), services (create, edit, scale, restart, update the image, roll back, and logs of every task), nodes (drain, pause, promote, demote, labels, remove), secrets and configs. A worker only shows that it's one: managers know the cluster.

Stacks on a manager can be **swarm stacks**, deployed with `docker stack deploy` from the same editor and files as Compose stacks. The image bundles the Docker CLI for that (`Port__DockerCli` picks another). As with Compose, `${VAR}` comes from the stack's `.env` only, and the stored registry credentials are passed on (`--with-registry-auth`). The editor also warns about settings swarm ignores, such as `container_name:`, `restart:` and `depends_on:`.

Services created or changed here are pinned to the digest their tag points at, as `docker service create` does, so every node runs the same image.

To see a node's own containers, logs and terminals, enrol the agent on that node as an endpoint (the Docker Swarm install command runs one on every node). Node pages link to the endpoint that reaches them.

### Container networks

A container's page connects it to networks and disconnects it, with aliases or a fixed address; so does a network's page. If the container belongs to a Compose stack managed here, **Also in the compose file** makes the same change in the stack's file, so the next deploy keeps it. The file is saved, not deployed. Stacks from a git repository are changed in the repository.

**Edit** on a network's page moves it to another subnet (or changes its other settings). Engines can't change a network, so it's removed and made again under the same name, and its containers are connected again with their aliases. They keep running, but lose the network for a moment and get new addresses. If the engine refuses the new settings, the network is put back. For a Compose stack's network, the new addresses can be written into the stack's file too. Swarm networks, and networks Sockless Port or its agent runs on, can't be edited.

Docker gives most new networks a /16. An administrator can set **address ranges** and a size (such as /24 from `10.200.0.0/16`) in an endpoint's settings. Bridge networks created here without a subnet then get the first free one, as do those of Compose stacks whose file sets no addresses. Networks made outside Sockless Port still follow Docker's own `default-address-pools`; the settings page shows what to put in `daemon.json` for those.

### File browsers

A container's **Files** tab shows its files as the container sees them, volumes and bind mounts included. Listing and editing run `find` and `stat` inside the running container (as root, so nothing is hidden by permissions), without a helper. Text files open in the same editor as for volumes and are saved through the engine's archive API, keeping owner, permissions and line endings. Each path says where it lives: in a volume, in a bind mount, or in the container's writable layer, where changes are lost when the container is recreated. Read-only mounts and read-only root filesystems can be read but not saved. *Download a path* fetches any file or folder as a tar archive. It works on stopped containers and on images without `find` and `stat` (distroless, scratch), which can't be listed. The tab also lists the container's mounts, with links to each volume's own file browser.

Both browsers upload files to the folder shown (up to 2 GB at a time; choose them, or drop them on the list and click **Upload**) and delete files. Existing files are replaced only when you tick **Replace files that already exist**, and keep their owner and permissions; new ones get the folder's owner and permissions 644. Folders can't be created or deleted. Programs that read a file only when they start, such as a certificate, need a restart to use the new one.

Browsing a volume's files starts a short-lived helper container that mounts the volume read-only, without a network. Text files up to 1 MiB (config, JSON, YAML and so on) open in an editor, with JSON and YAML highlighted and checked before they're saved; saving one (like uploading or deleting) starts a second helper that mounts the volume writable for that change only, keeps the file's owner, permissions and line endings, and refuses to overwrite changes made since you opened it. Both use `busybox:1.37`, pulled when missing. On hosts without internet access, set `Port__HelperImage` to an image the engine already has that provides `find` and `stat`.

### Podman

Mount the Podman socket in place of the Docker one:

| Mode | Socket to mount at `/var/run/docker.sock` |
|---|---|
| Rootful | `/run/podman/podman.sock` (enable it with `systemctl enable --now podman.socket`) |
| Rootless | `$XDG_RUNTIME_DIR/podman/podman.sock` (enable it with `systemctl --user enable --now podman.socket`) |

On SELinux hosts, add `:z` to the socket mount or run with `--security-opt label=disable`.

On Podman the sidebar gets **Pods**: each pod with its containers, and start, stop, restart and remove (which removes the pod's containers too). Container lists say which pod a container is in and filter by pod. A container in a pod isn't offered *Recreate*, because Docker's API, which Sockless Port uses for containers, can't put the new one back in the pod.

Rootless engines (Docker or Podman) are badged on the dashboard. The container form says that they can't publish ports below 1024 and that limits need cgroups v2 with the controllers delegated to the engine's user. When an engine call fails for one of these reasons, the error says what to do.

### Users and roles

The first administrator is created at setup. Under **Users**, administrators add people and give each a role per endpoint: viewer (reads everything), operator (also changes containers, images, volumes, networks, pods and Compose stacks, and opens consoles) or swarm operator (also changes the swarm). A role "on all endpoints" also covers endpoints added later. Every change is in the **Audit log**, with who made it, the target, the endpoint and the outcome.

Each user chooses below the menu whether times are shown in their browser's time zone or in UTC; Settings has the default.

### On your phone

Sockless Port works on a phone, and can be installed as an app. Both parts below need [HTTPS](#https) with a certificate that the phone trusts, and a name instead of an IP address.

- **Install it:** on Android, open Sockless Port in Chrome and choose **Install app** in its menu. On an iPhone, open it in Safari and choose **Share > Add to Home Screen**. Without a connection to Sockless Port, the app only says so. It keeps no pages on the phone.
- **Sign in with your fingerprint or face:** open your own name at the bottom of the menu, choose **Passkeys** and add one. Do that on the phone itself, or on any computer with a fingerprint reader, camera or PIN. It replaces your password. Users who only sign in through single sign-on can't have one.

A passkey belongs to the name in the address. After changing that name, sign in with your password and add new ones.

### Single sign-on

Sign-in through an OpenID Connect provider (Keycloak, Authentik, Entra ID, …) works next to passwords:

```yaml
environment:
  Port__Oidc__Authority: https://auth.example.com/realms/main
  Port__Oidc__ClientId: sockless-port
  Port__Oidc__ClientSecret: ${OIDC_SECRET}
  # Optional: Port__Oidc__DisplayName, Port__Oidc__Scopes__0, Port__Oidc__CreateUsers=true,
  # Port__Oidc__DefaultRole=Viewer, Port__Oidc__DisablePasswordLogin=true
```

Register `https://<host>/signin-oidc` as the redirect URI. Users are matched by their verified email address, so add them under Users with it first, or set `Port__Oidc__CreateUsers=true` to create them on their first sign-in (with no access until you grant some).

### HTTPS

A reverse proxy that terminates TLS is the usual setup; set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` behind one. Sockless Port can also serve HTTPS itself:

```yaml
ports:
  - "9443:8443"
environment:
  Port__Https__Port: "8443"
  Port__Https__HostNames__0: port.example.com   # for the internal CA's certificate
  # Or your own: Port__Https__Certificate=/certs/tls.crt, Port__Https__CertificateKey=/certs/tls.key
  # Port__Https__RedirectHttp: "true", Port__Https__PublicPort: "9443"
```

Without a certificate of yours, the internal CA (the one that signs agent certificates) issues one and renews it. Download the CA certificate from Settings to trust it in browsers.

### Vulnerability scanning

Images can be scanned for known vulnerabilities with [Trivy](https://github.com/aquasecurity/trivy), which the image includes. Scan one image from its Vulnerabilities tab, a container's image from its overview, or everything containers use from the Images page; Settings can scan daily or weekly. Each image is copied from its engine to the Sockless Port server and scanned there, so it works the same for remote agents and Podman, and the result is shared by every endpoint with the same image. Packages installed in a running container after it started aren't part of the image, so they aren't covered.

A finding you've reviewed can be marked as an accepted risk, with the reason and an optional expiry: it stays in the scan but no longer counts, and its comment thread keeps the reasoning for whoever looks next.

Trivy downloads its vulnerability databases into `/data/scanner` when they're due. Without internet access, point it at a mirror (`Port__Scanner__DatabaseRepositories__0`, `Port__Scanner__JavaDatabaseRepositories__0`), or copy the databases in and set `Port__Scanner__SkipDatabaseUpdate=true`.

### Backups

Settings downloads a backup of the data volume (database, encryption keys, internal CA and stack files) as one `.tar.gz`, taken while everything runs. Restoring one is checked on upload and applied at the next start; the compose file's `restart: unless-stopped` brings Sockless Port back by itself. A backup can decrypt the stored registry passwords and reach every agent, so keep it safe.

Settings can also take backups daily or weekly into a folder (`/data/backups` by default; mount another path into the container to keep copies off the data volume), keeping the newest few, and encrypt them with a passphrase (AES-256-GCM). Keep a copy of the passphrase elsewhere: an encrypted backup can't be restored without it. A failed backup sends a notification to rules that ask for it.

### Maintenance

The Maintenance page (administrators) lists everything that runs on a schedule, with when it last ran, how it went, and when it runs next: backups, image update checks, vulnerability scans, and prunes. A prune is set per endpoint: dangling or all unused images (optionally only older ones), unused anonymous volumes (named volumes only when you choose so), unused networks and build cache, daily or weekly. Each run is in the audit log with what it removed.

### Security

Access to the engine socket is equivalent to root on the host. Keep Sockless Port off the public internet, give people the least role they need, and read [docs/security.md](docs/security.md) for what Sockless Port protects and what it can't.

## Develop

Needs the .NET 11 SDK. Node is not needed: the build downloads the Tailwind standalone CLI, and the CodeMirror bundle is checked in (rebuild it from `build/codemirror/` when bumping it). Stacks need `docker-compose` or the `docker compose` plugin on the PATH, swarm stacks the `docker` CLI, and stacks from a repository `git` (2.31 or later) and `ssh`.

```sh
dotnet build
dotnet test
dotnet run --project src/Sockless.Port.Web
```

To run your own build as a container, build the image from the repository:

```sh
DOCKER_GID=$(stat -c %g /var/run/docker.sock) docker compose -f docker/compose.yaml up -d --build
```

See [AGENTS.md](AGENTS.md) for the project layout and conventions.

## License

[MIT](LICENSE). Third-party components are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
