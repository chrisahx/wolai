# wolai
wake on lan + llm proxy + and both combined

## Architecture

![Wolai architecture: clients send LLM requests through Caddy to the LLM proxy, which wakes backend machines using Wake-on-LAN.](docs/images/wolai-architecture.png)

The diagram illustrates the intended architecture. The power-off agents are now
implemented, but they never listen for inbound requests: the agents' "listen to power
off requests" arrows are outbound HTTPS polls from each machine to the wolai server, so no
inbound port is opened on a machine. See [Power off machines](#power-off-machines) and the
[agent deployment guide](docs/agent.md).

## Wake a device through UniFi

The following flow was tested on a UniFi Cloud Gateway Fiber: authenticate with
local admin credentials, save the session cookie and CSRF token, then POST to the
Network application's Wake-on-LAN endpoint. These are internal UniFi endpoints;
they may change with firmware or Network application updates.

Run these commands in **fish**, from a device that can reach the gateway. The
example uses gateway `172.16.3.1`, site `default`, and the tested device's wired
Ethernet MAC address `9c:6b:00:e7:75:25`. Replace them as appropriate.

### 1. Log in and save the session

Use a dedicated **local UniFi admin account**, not a UI.com cloud login or an API
key. Replace the credential placeholders below (JSON-escape any quotes or
backslashes in your credentials).

```fish
umask 077

curl --insecure --silent --show-error --fail-with-body \
  --cookie-jar unifi-cookies.txt \
  --dump-header unifi-headers.txt \
  --header 'Content-Type: application/json' \
  --data '{"username":"YOUR_LOCAL_ADMIN","password":"YOUR_PASSWORD"}' \
  --write-out '\nHTTP status: %{http_code}\n' \
  'https://172.16.3.1/api/auth/login'
```

Expect HTTP `200`. Use HTTPS directly: HTTP can return a `301` redirect.
`--insecure` is included only for this local test because the gateway presented a
self-signed certificate. It disables server identity verification, so verify the
gateway IP before sending credentials. For permanent automation, remove it and
use a trusted certificate or `--cacert /path/to/verified-certificate.pem`.

### 2. Extract the CSRF token and send Wake-on-LAN

Run this from the same directory as the saved session files:

```fish
set CSRF_TOKEN (awk 'tolower($1) == "x-csrf-token:" {
  gsub("\r", "", $2); print $2; exit
}' unifi-headers.txt)

curl --insecure --silent --show-error --fail-with-body \
  --request POST \
  --cookie unifi-cookies.txt \
  --header "X-CSRF-Token: $CSRF_TOKEN" \
  --write-out '\nHTTP status: %{http_code}\n' \
  'https://172.16.3.1/proxy/network/v2/api/site/default/wake-on-lan/9c:6b:00:e7:75:25'
```

The working request uses **POST with no request body**; the MAC address is in the
URL. This request successfully woke the tested device. Wake-on-LAN must be enabled
in the target's BIOS/UEFI and Ethernet adapter settings.

The older `/proxy/network/api/s/default/cmd/devmgr` endpoint with
`{"cmd":"wol","mac":"..."}` returned HTTP `200` and `{"meta":{"rc":"ok"},"data":[]}`
but did **not** wake the device in this test. Use the v2 endpoint above instead.
If behavior differs on another version, inspect the browser's Network tab while
triggering Wake-on-LAN in UniFi and compare the URL, method, and request body.

Session cookies expire; log in again when needed. The cookie and header files
contain session secrets: **do not commit or share them**. Delete them after testing:

```fish
rm -f unifi-cookies.txt unifi-headers.txt
set --erase CSRF_TOKEN
```

For permanent automation, store credentials in a secret store rather than putting
them in scripts or shell history.

### Use the service from Blazor

- `/`: lists configured machines, each health check's status and last-check UTC
  timestamp, and a **Wake** button. A background worker checks all machines
  immediately on startup and every **10 seconds**, even when no page is open.
  Results update live through Blazor Interactive Server's existing SignalR
  connection; no extra SSE connection is needed. All dashboards share the same
  checks. The next checks automatically detect when a woken machine becomes healthy.
  New checks show a neutral **Not checked yet** indicator; previous results remain
  visible while rechecking. Unexpected check failures show **Check error** rather
  than claiming the target is down. Old results or database refresh failures are
  marked **Stale**; refresh failures are retried automatically.
- `/credentials`: creates or updates the single UniFi account. Username and
  password are encrypted in the database. The saved password is never displayed;
  leave the password field blank when updating to keep it.
- `/machines`: manages **machine → provider instances → models**. Add a provider
  with a friendly name, free-text software type (e.g. `llama.cpp` or `Strata`),
  HTTP/HTTPS scheme, and port (1–65535). Add one or more backend model identifiers
  within each provider. A provider represents one running endpoint, not a software
  brand: two single-model llama.cpp processes on different ports are two providers;
  a multi-model server endpoint is one provider with several models. Listing a
  model does not load it or guarantee it is currently ready.
  Provider authentication supports **None** or **Bearer**. Saved tokens are encrypted
  and never displayed. Leave the masked token input blank to keep an existing token,
  enter a new value to replace it, or select None to remove authentication. Enter
  the token alone, without the `Bearer` prefix. Prefer HTTPS: encryption in the
  database does not protect tokens sent over HTTP.
  An optional provider health-check path (e.g. `/health`) is resolved against its
  configured endpoint. Choose whether it uses provider authentication. Machine-level
  Ping/HTTP checks remain independent. HTTP checks consider 2xx healthy, time out
  after five seconds, do not follow redirects, and require valid HTTPS certificates.
  The dashboard groups machine and provider checks separately. A healthy provider
  does not guarantee every model is loaded. Changes to provider configuration or
  tokens invalidate its previous health result on the next polling cycle.
  **Save machine** persists nested edits atomically; **Cancel** discards edits and
  replacement tokens. This page only configures checks; it does not execute them.

### Background health monitoring

Configure `MachineHealth` in `src/Wolai.Web/appsettings.json`:

```json
"MachineHealth": {
  "IntervalSeconds": 10,
  "MaxConcurrency": 8,
  "StaleAfterSeconds": 30
}
```

Intervals and stale thresholds must be 1–86400 seconds, with the stale threshold
at least the interval; concurrency must be 1–256. Polling cycles never overlap:
when a cycle takes longer than its interval, missed ticks are skipped. Each check
still has a five-second timeout. Configuration and credential availability are
refreshed each cycle, including on already-open dashboards. Changed checks lose
old results; deleted checks are removed. Live updates arrive as individual checks
finish. A slow browser retains only the latest full snapshot instead of queuing
all intermediate results. Leaving the dashboard unsubscribes without stopping
background checks.

Results are in memory only (no history or database migration), and reset when the
app restarts. This is a **single-web-instance** design: each replica would run its
own worker. Before scaling out, use one elected/dedicated worker with shared
state and pub/sub. The dashboard's stale indicator is also refreshed locally, so
it can age out old results even if the worker stops publishing.

Dashboard wake requests use the saved gateway IP over HTTPS and the selected
machine's MAC address. Each request owns its UniFi client and session cookies.
The service re-authenticates and retries once on HTTP `401` or `403`.
A completed call means the gateway accepted the request, not that the machine is
confirmed awake.

Configure `Unifi:Site` in `src/Wolai.Web/appsettings.json`. The dashboard uses
the saved gateway, not `Unifi:BaseUrl` (which remains available for direct use of
the low-level `IUnifiWakeService`). Certificate validation is enabled by default.
For the local self-signed gateway, `appsettings.Development.json` sets
`Unifi:AllowUntrustedCertificate` to `true` (equivalent to curl `--insecure`),
only for the UniFi HTTP client. This skips server identity verification; use it
only on a trusted local network. In production, leave it `false` and configure a
trusted gateway certificate.

The dashboard requires sign-in with a single admin account; see
[Dashboard authentication](#dashboard-authentication) below.

## Deployment

### Docker Compose (web + PostgreSQL)

Install Docker Engine with the Compose plugin on the server. Copy
[`compose.yaml`](compose.yaml) and [`.env.example`](.env.example) into the same
directory (or clone this repository), then run:

```sh
cp .env.example .env
chmod 600 .env
# Edit .env: set POSTGRES_PASSWORD and AUTH_PASSWORD to separate strong passwords.
# Generate each one with: openssl rand -hex 32

docker compose pull
docker compose up -d
docker compose ps
docker compose logs -f web
```

Sign in at `http://localhost:8080` with `admin` and your `AUTH_PASSWORD`.
For a remote server, use an SSH tunnel (`ssh -L 8080:127.0.0.1:8080 user@server`)
or configure an HTTPS reverse proxy. The web port binds to server loopback by
default; change `WEB_BIND_ADDRESS` and `WEB_PORT` in `.env` if needed. PostgreSQL
has no published host port. **Do not expose this service directly to the internet:**
the `/v1` proxy API is anonymous; restrict access at your firewall/reverse proxy.

The app waits for PostgreSQL to be healthy and applies database migrations on
startup. Named volumes preserve PostgreSQL data and the Data Protection key ring
across container replacements. The key volume uses the existing image's writable
`/app/.keys` directory, so the web process runs as its normal non-root user.
Back up **both volumes**; losing the keys makes saved credentials unreadable.
`docker compose down` preserves them; **`docker compose down -v` deletes them**.
Changing `POSTGRES_PASSWORD` after initialization does not change the existing
database role's password; rotate it in PostgreSQL as well.

For upgrades, back up first, set `WOLAI_WEB_IMAGE` to the desired release tag or
digest in `.env`, then run `docker compose pull && docker compose up -d`.
`latest` tracks `main`; startup migrations may make downgrades incompatible.
To build the checked-out source instead of pulling the published web image:

```sh
docker build -f src/Wolai.Web/Dockerfile -t wolai-web:local .
WOLAI_WEB_IMAGE=wolai-web:local docker compose up -d --pull never
```

TLS termination must support WebSockets for Blazor. Note that Docker bridge
traffic is not a loopback peer: the app's current loopback-only forwarded-header
trust does **not** automatically trust a host or container reverse proxy. Configure
an explicitly trusted proxy before relying on forwarded HTTPS headers and Secure
cookies; do not enable blanket trust of arbitrary forwarded headers.

### Container configuration

The web image is published to `ghcr.io/chrisahx/wolai-web` on `main` and `v*` tags.
It listens on port 8080; set `ConnectionStrings__wolai` for PostgreSQL and
`DataProtection__KeyRingPath` to a persistent mounted volume writable by the app. Preserve
that key ring across replacements or stored credentials become unreadable. Terminate TLS at
a trusted front proxy; forwarded headers are trusted only from loopback peers.

Agent releases are published on `v*` tags with linux-x64 binary and SHA-256 assets. After the
installer reaches `main` and a release is published, generate a pairing token on `/machines`
and copy the dashboard one-liner, or use [`deploy/install-agent.sh`](deploy/install-agent.sh).
See the [agent guide](docs/agent.md) for prerequisites, token security and manual installation.

## Power off machines

Each machine that should be powered off runs a small **wolai agent** (a single-file service;
see the [agent deployment guide](docs/agent.md)). The agent polls the server over outbound
HTTPS and executes power-off commands with a narrowly scoped sudo rule, so no inbound port is
opened on the machine and the server needs no route to it.

- **Manual power off.** Each dashboard machine card has a **Power off** button next to Wake,
  with an inline confirmation. Confirming enqueues a `poweroff` command with a TTL
  (default 300 seconds) and returns immediately; the agent shuts the machine down when it
  picks the command up on its next poll. While a command is pending or delivered, further
  enqueues (including from the idle worker) are deduplicated to the same command. If the
  agent never polls before the TTL passes, the command expires and is never executed.
  Manual power off is unconditional: it does not check machine health or in-flight requests.
- **Agent indicator.** Each machine card shows an agent status dot derived from a heartbeat:
  the agent's every successful poll (even with an empty queue) updates a persisted
  `LastSeenAt`, and the agent is considered **offline** once the last poll is older than 3
  missed polls (3 × 10s ≈ 30 seconds; never-seen agents show as unknown). This reflects agent
  liveness only — it is a separate signal from the machine's LLM health checks and says
  nothing about whether the machine is serving correctly.
- **Automatic idle power off.** On `/machines`, each machine has an optional **Idle timeout**
  field: seconds of inactivity before automatic power-off. **Blank means never**; there is no
  global default. When set, a background worker (every 10 seconds) enqueues the same TTL'd
  power-off command only when all gates pass: a recorded idle baseline exists and has been
  idle beyond the threshold (any new routed request resets the timer; a machine with no
  recorded request activity has no baseline and is never eligible), zero in-flight proxied
  requests, no pending wake-on-request wait, and a healthy probe set — a machine with no
  health checks configured counts as healthy, as does one not yet present in the health
  snapshot (it will be checked on the next monitoring cycle). The idle baseline is measured
  in memory and resets when wolai restarts. The agent's heartbeat does not gate eligibility;
  an offline machine's command simply expires.

Not implemented (and not planned by this feature): no drain gate beyond the in-flight check,
no power-off history or auditing UI, no agent-reported health (the agent reports only command
results), and no WebSocket or other push channel — delivery is poll-based only.

## Dashboard authentication

The Blazor dashboard is protected by cookie authentication with a single admin
account seeded from configuration. All component pages (`/`, `/credentials`,
`/machines`, `/proxy`) require a session; anonymous requests are redirected to
`/login`. The `/v1` LLM proxy API, health endpoints and static assets remain
anonymous, so existing LLM clients and monitoring keep working unchanged.

### Configuration

| Key | Default | Description |
| --- | --- | --- |
| `Auth:Username` | `admin` | Admin account name. Must not be empty. |
| `Auth:Password` | (none) | Optional. When set, must be at least 8 characters. When empty or absent, a random password is generated on every run. |
| `Auth:SessionHours` | `8` | Sliding session expiration in hours. Must be at least 1. |

Invalid values (empty username, a configured password shorter than 8 characters,
or `SessionHours` below 1) fail startup fast with a clear configuration error.

### Generated passwords

When `Auth:Password` is not set, the app generates a cryptographically random
password at startup and logs it once to the console at Warning level with
guidance. The generated password is never persisted anywhere and changes on
every restart, so each run without a configured password gets a fresh one.
For real deployments, set a persistent password through the `Auth__Password`
environment variable (or user-secrets/a secret store) instead of committing it
to `appsettings.json`. A configured password is never written to logs.

### Session and login hardening

- The session cookie `.Wolai.Auth` is `HttpOnly` and `SameSite=Lax`, with
  sliding expiration of `Auth:SessionHours`. It is marked `Secure` on HTTPS
  requests only (`SameAsRequest`). Browsers discard `Secure` cookies sent over
  plain HTTP (except on `localhost`), so an always-`Secure` cookie would make
  sign-in silently fail on HTTP deployments reachable by hostname or IP: the
  server accepts the credentials, the browser drops the cookie, and the next
  request is challenged back to the login page. Serve the dashboard over HTTPS
  (for example via Caddy) for the full hardening.
- Behind a reverse proxy the app trusts `X-Forwarded-For` and
  `X-Forwarded-Proto` from loopback peers only, so the `Secure` flag follows
  the real scheme when a local proxy (for example Pangolin) terminates TLS;
  forwarded headers from external clients are ignored.
- Login and logout are antiforgery-protected form POSTs to `/account/login`
  and `/account/logout`.
- `returnUrl` is honored only for local absolute paths, so a login cannot be
  turned into an open redirect.
- Wrong username and wrong password produce the same generic failure, and the
  credential comparison is timing-resistant.

Known limitation: an established Blazor Server circuit persists until
reconnect; session expiry takes effect on the next full page load.

## Database models

EF Core stores these models in PostgreSQL through `WolaiDbContext`:

- `UnifiCredentials`: name, optional description, encrypted username/password,
  and gateway IP. Independent of machines.
- `Machine`: name, optional description, IP, MAC, collections of providers and health checks,
  encrypted agent token and one-time pairing token (shown once in the dashboard, expired or
  consumed), last agent heartbeat (`LastSeenAt`), and an optional idle power-off threshold
  (null means idle power-off is disabled).
- `InferenceProvider`: machine ID, required name and software type (up to 200
  characters each), HTTP/HTTPS scheme, port, authentication type, encrypted optional
  bearer token, optional health-check path, authentication toggle for health checks,
  configuration revision, and models.
- `Model`: provider ID and required backend API model identifier (up to 200 characters).
  Deleting a machine cascades to its providers and models; deleting a provider
  cascades to its models. Models referenced by virtual-model mappings prevent either
  deletion; remove those mappings first.
- `VirtualModel`: unique, case-sensitive public model name, enabled status, and
  one or more targets referencing existing machine models. Managed on `/proxy`.
  Each target also stores its optional wake-on-request policy and startup limits.
- `HealthCheck`: machine ID, name, type (`Ping` or `Http`), and target.
  Ping targets are IP addresses; HTTP targets are full HTTP/HTTPS URLs including
  any port and path. Deleting a machine also deletes its health checks.
- `MachineAgentCommand`: machine ID, type (only `Poweroff` today), status (`Pending`,
  `Delivered`, `Completed` or `Expired`), created/delivered/completed timestamps, expiry, and
  an optional result note (stored truncated to 500 characters). Commands are idempotent per
  machine — at most one pending/delivered power-off at a time — and expire via a lazy TTL
  sweep on poll/ack. Deleting a machine cascades to its commands.

All IDs are GUIDs generated when entities are created. Normal EF Core
`SaveChanges` calls validate required fields and addresses. The initial migration
is applied by the existing startup migration code.

UniFi credentials and provider bearer tokens use ASP.NET Core Data Protection,
with separate protection purposes. Keys default to
`src/Wolai.Web/.keys` (the web app's content root); override with
`DataProtection:KeyRingPath` or the environment variable
`DataProtection__KeyRingPath`. Keep this directory persistent across deployments
and container restarts, and back it up separately from the database. All app
instances sharing the database must use the same key ring. Losing the keys makes
stored credentials unreadable. Keys are not additionally encrypted at rest by
this file-system configuration: restrict directory permissions to the app account
and use protected storage in production. Never commit keys or log plaintext
credentials.

A unique constant column and database check constraint enforce a single UniFi
credentials record, even for concurrent inserts. Proxy routing is stored in the
database and managed on `/proxy`.

**Development schema reset:** the provider refactor replaces the previous migration
history with `InitialProviderSchema`. There is no existing-data upgrade path.
Drop/recreate an old local development database before starting this version.
Startup applies the new schema; it does not automatically wipe databases.

Run the page and service tests with:

```sh
dotnet test tests/Wolai.Web.Tests/Wolai.Web.Tests.csproj
```

Verify the production container packaging with Docker, Bash and curl:

```sh
docker build -t wolai-web:smoke -f src/Wolai.Web/Dockerfile .
bash tests/deployment-smoke.sh wolai-web:smoke
```

The smoke test starts disposable web/PostgreSQL containers, checks the login page,
Blazor bootstrap JavaScript and theme CSS over HTTP, then removes its containers
and network. It does not use a production database. The Docker restore step must
see the Razor sources; restoring only the project files can omit Blazor framework
assets from the published image, leaving pages stuck on loading with a 404 for
`/_framework/blazor.web.js`.

Tests default to isolated SQLite databases. To exercise the PostgreSQL migrations
and constraints too, set `WOLAI_TEST_POSTGRES` to a local PostgreSQL connection
string whose account can create databases, then run the same command. Each test
creates and drops its own randomly named `wolai_tests_*` database; it never resets
the database named in that connection string. Never commit connection secrets.

## Configure the LLM proxy

All proxy mappings are configured through the Blazor **Proxy** page (`/proxy`)
and persisted in PostgreSQL. There are no proxy settings in `appsettings.json`.

1. On `/machines`, add machines, their provider instances (including endpoint and
   optional Bearer authentication), and each provider's models. A model's Name must
   be the exact identifier accepted by that backend.
2. On `/proxy`, select **Add virtual model**, enter a public name such as
   `local-model`, and select one or more machine/provider/model targets.
3. Save, then configure your agent's OpenAI-compatible base URL as
   `https://<wolai-host>/v1` and its model as `local-model`.

For example:

| Virtual name | Machine | Backend model |
| --- | --- | --- |
| local-model | machine_1 | model_1 |
| local-model | machine_2 | model_2 |

One target receives every request. Multiple targets use round-robin balancing.
After selecting a target, the proxy replaces the top-level JSON `model` with that
target's real model name. Select models with compatible capabilities; Wolai does
not translate differences between their APIs.

Use **Edit** to change the name or targets, or disable a virtual model. **Delete**
removes the mapping after confirmation. Saves apply to subsequent requests without
restarting; requests already in progress continue with their original configuration.
Machine IP, model name, provider endpoint, and token changes saved on `/machines`
also refresh routing.
This is a single-web-instance design; cross-instance configuration synchronization
is not implemented.

Backends must expose an OpenAI-compatible API over HTTP or HTTPS at the selected
machine's IP and provider's port. Incoming paths and queries are preserved, so
backends must serve `/v1/*`.

**Caller-token passthrough has been removed.** For Bearer providers, the proxy
replaces incoming Authorization with the selected provider's saved token. For
None providers, it removes Authorization entirely. Tokens are applied per request
only after backend selection and are not put into YARP metadata or dashboard
snapshots. Backend authentication does not authenticate clients to Wolai.

`GET /v1/models` lists enabled virtual names only. With no configuration it returns
an empty list. JSON POST endpoints such as chat completions, completions, responses,
and embeddings route using their top-level `model` field. Unknown or disabled model
names return JSON `404` errors; malformed JSON or missing model fields return
`400`. Compressed bodies, multipart APIs, and requests without a model field
(other than the model catalog) are not supported. There is no implicit backend
passthrough.

Backend API errors and response bodies—including backend-reported model names—are
preserved. SSE responses remain streamed, and client disconnects cancel forwarding.
A missing target or a backend connection failure returns a clear JSON `503`.
There are no automatic inference retries, health-based failover, or conversation affinity:
an unavailable target can fail its turn even if another target is reachable.
Optional wake-on-request can wait for the selected target before forwarding, as described below.
Machine dashboard health results remain independent of proxy routing.

**Migration from the old proxy:** recreate the old backend as a machine/provider/model and
each `ModelAliases` entry as a virtual model on `/proxy`. The old `ModelAliases` and
`ReverseProxy` settings are no longer read; there is no automatic import.

### Wake a proxy target automatically

On `/proxy`, edit a virtual model, select a backend target, and expand its
**Wake-on-LAN** section. Enable **Wake on request** to hold incoming requests while
that target starts. The feature defaults to **off**, including for existing targets.
Configure the provider's health-check path (for example `/health`) on `/machines`
first, and save working UniFi credentials on `/credentials`. The machine's existing
MAC address and gateway settings are reused; WoL must already work for that machine.

| Per-target setting | Default | Allowed range |
| --- | --- | --- |
| Wake/readiness deadline | 180 seconds | 1–3600 seconds |
| Readiness poll interval | 2 seconds | 1–60 seconds |
| Readiness check timeout | 5 seconds | 1–30 seconds |
| Wake cooldown | 30 seconds | 1–3600 seconds |
| Maximum waiting requests | 20 | 1–100 |
| Retry-After | 30 seconds | 1–3600 seconds |

Poll intervals and check timeouts cannot exceed the startup deadline. The deadline
covers the entire readiness wait, including its initial check and UniFi calls;
it does not cover subsequent inference. Poll intervals are pauses between completed
checks, not a fixed-rate schedule. Saves apply to new requests; pending requests keep
their selected endpoint, model, authentication, and startup policy.

The proxy selects a target using normal round-robin routing, checks provider
readiness immediately, sends WoL if unavailable, and polls until ready. Only then
does it forward the original request, once, and stream the backend response normally.
No response headers or fake SSE data are sent during startup. The readiness check
uses the provider's configured authentication toggle, requires a 2xx response, does
not follow redirects, and validates HTTPS certificates. A 401/403 is reported as a
configuration error rather than triggering WoL. A failed check means unavailable,
not necessarily powered off. Provider health may not guarantee that a particular
model is loaded; choose a readiness endpoint appropriate to your inference server.
Removing a provider's health-check path requires disabling its wake-enabled targets first.

Concurrent requests share polling when provider endpoint/revision and polling
settings match. Wake calls are serialized/deduplicated per machine, even across
different providers and virtual models. While targets remain unavailable, wake
packets may be resent after the cooldown. The strictest cooldown among active
waiters applies, measured from the last wake attempt. Polling stops when its last
waiter leaves; a wake call already in progress may finish. Client disconnects cancel
only that client's wait/forwarding, not other requests or the machine's boot.

Startup deadline expiry, wake failures, and a full target queue produce JSON `503`
responses with the configured `Retry-After` header. Clients are not guaranteed to
honor this header. Requests being checked for readiness count toward the per-target
queue limit, across configuration refreshes. JSON proxy request bodies are limited
to **1 MiB**, including when wake-on-request is off; larger bodies return `413`.
Request buffering spills to temporary files above 64 KiB, so allow writable temporary
storage. Queue slots are released before inference begins.

**Client and upstream timeouts must allow startup plus initial inference.** Wolai
cannot extend a client's or load balancer's first-byte/response-header timeout. For
a 60+ second boot, start with a 180-second readiness deadline and a client/upstream
budget of at least 300 seconds, then adjust for model loading and first-token time.
Backend forwarding/stream inactivity timeouts are separate and start after the wait.
No inference POST is automatically replayed on transport failure.

Startup coordination is in memory and **single-instance only**, like existing proxy
configuration and health monitoring. Multiple replicas would require shared wake
coordination and admission limits. The incremental `AddTargetWakeSettings` migration
preserves existing mappings and backfills disabled/default policies; startup applies
it automatically. This does not change the earlier provider-schema reset requirement.

### Try it

Run the existing Aspire AppHost (requires the .NET 10 SDK and a container runtime
for PostgreSQL):

```sh
dotnet run --project src/Wolai.AppHost
```

Startup applies the database migrations. Open the web endpoint shown in Aspire,
configure your machines and virtual models, then test:

```sh
export PROXY_URL="https://localhost:<web-port>"
curl -N "$PROXY_URL/v1/chat/completions" \
  -H 'Content-Type: application/json' \
  -d '{"model":"local-model","messages":[{"role":"user","content":"Hello!"}],"stream":true}'

curl "$PROXY_URL/v1/models"
```

Trust the local HTTPS development certificate with `dotnet dev-certs https --trust`
if needed. Configure any backend token on its provider in `/machines`, not in curl.

**Keep Wolai private.** The dashboard requires the admin sign-in described in
[Dashboard authentication](#dashboard-authentication), but the app adds no rate
limits and the `/v1` proxy API and health endpoints stay open by design: anyone
who can reach `/v1` can send requests to your backends, so restrict network
access to trusted clients as appropriate.
