# wolai
wake on lan + llm proxy + and both combined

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
- `/machines`: lists machines, their hosted models, and their checks. **Add machine**
  opens a form; **Add model** adds Provider, Name, and Port fields (1–65535).
  A machine can have multiple models, including models sharing a port.
  **Edit machine** opens the same form with its current details; models and health
  checks can be added, changed, or removed. **Save machine** persists the changes;
  **Cancel** discards them.
  **Add health check** adds another check to that machine. Ping uses the target
  IP; HTTP GET treats a 2xx response as healthy. Checks time out after five seconds,
  do not follow redirects, and require valid HTTPS certificates. This page only
  lists configuration; it does not run health checks.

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

The app currently adds no application-level authentication. Keep these pages
private: anyone with access can change credentials, configure network targets,
and send wake requests.

## Database models

EF Core stores these models in PostgreSQL through `WolaiDbContext`:

- `UnifiCredentials`: name, optional description, encrypted username/password,
  and gateway IP. Independent of machines.
- `Machine`: name, optional description, IP, MAC, and collections of models and health checks.
- `Model`: machine ID, required provider and name (up to 200 characters each),
  and port (1–65535). Deleting a machine also deletes its models, unless a model
  is referenced by a virtual model; remove its proxy mappings first.
- `VirtualModel`: unique, case-sensitive public model name, enabled status, and
  one or more targets referencing existing machine models. Managed on `/proxy`.
- `HealthCheck`: machine ID, name, type (`Ping` or `Http`), and target.
  Ping targets are IP addresses; HTTP targets are full HTTP/HTTPS URLs including
  any port and path. Deleting a machine also deletes its health checks.

All IDs are GUIDs generated when entities are created. Normal EF Core
`SaveChanges` calls validate required fields and addresses. The initial migration
is applied by the existing startup migration code.

Credential encryption uses ASP.NET Core Data Protection. Keys default to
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
credentials record, even for concurrent inserts. If an existing database already
contains multiple credential records, keep only the intended record before
applying the `SingleUnifiCredentials` migration. No credentials are deleted
automatically. Proxy routing is stored in the database and managed on `/proxy`.

Run the page and service tests with:

```sh
dotnet test tests/Wolai.Web.Tests/Wolai.Web.Tests.csproj
```

## Configure the LLM proxy

All proxy mappings are configured through the Blazor **Proxy** page (`/proxy`)
and persisted in PostgreSQL. There are no proxy settings in `appsettings.json`.

1. On `/machines`, add your backend machines and their models. The model's Name
   must be the exact identifier accepted by that backend; Port is its API port.
2. On `/proxy`, select **Add virtual model**, enter a public name such as
   `local-model`, and select one or more machine/model targets.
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
Machine IP, model name, and port changes saved on `/machines` also refresh routing.
This is a single-web-instance design; cross-instance configuration synchronization
is not implemented.

Backends must expose an OpenAI-compatible API over HTTP at the selected machine's
IP and model's port. Incoming paths and queries are preserved, so backends must
serve `/v1/*`. Backend credentials are not stored separately: the caller's
Authorization header is forwarded unchanged.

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
There are no automatic retries, health-based failover, or conversation affinity:
an unavailable target can fail its turn even if another target is reachable.
Machine dashboard health checks remain independent of proxy routing.

**Migration from the old proxy:** recreate the old backend as a machine/model and
each `ModelAliases` entry as a virtual model on `/proxy`. The old `ModelAliases` and
`ReverseProxy` settings are no longer read; there is no automatic import.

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
  -H 'Authorization: Bearer YOUR_BACKEND_KEY' \
  -d '{"model":"local-model","messages":[{"role":"user","content":"Hello!"}],"stream":true}'

curl "$PROXY_URL/v1/models"
```

Trust the local HTTPS development certificate with `dotnet dev-certs https --trust`
if needed. If the backend does not require a key, omit the Authorization header.

**Keep Wolai private.** The app adds no authentication or rate limits. Anyone who
can access it can change proxy mappings and send requests to your backends.
